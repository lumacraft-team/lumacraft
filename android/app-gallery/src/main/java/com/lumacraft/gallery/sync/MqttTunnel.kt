package com.lumacraft.gallery.sync

import android.util.Log
import java.io.IOException
import java.io.InputStream
import java.io.OutputStream
import java.nio.ByteBuffer
import java.nio.ByteOrder
import java.security.GeneralSecurityException
import java.security.SecureRandom
import java.util.TreeMap
import java.util.concurrent.CountDownLatch
import java.util.concurrent.Executors
import java.util.concurrent.LinkedBlockingQueue
import java.util.concurrent.atomic.AtomicBoolean
import kotlin.concurrent.thread
import java.util.concurrent.ScheduledExecutorService
import java.util.concurrent.Semaphore
import java.util.concurrent.TimeUnit
import java.util.concurrent.atomic.AtomicReference
import javax.crypto.Cipher
import javax.crypto.Mac
import javax.crypto.spec.GCMParameterSpec
import javax.crypto.spec.SecretKeySpec

/**
 * LCT1：公共 MQTT broker 上的“小文件中继”隧道（Android 侧）。
 *
 * 当局域网、IPv6、UDP 打洞、自建中继都不可用时，通过公共 MQTT 转发字节，
 * 让现有 LCP2 握手与文件帧照常运行。
 *
 * - 方向主题：.../lct1/up（手机→电脑）、.../lct1/down（电脑→手机）；
 * - 整帧 AES-256-GCM，密钥由 p2pKey 派生，broker 只能看到密文；
 * - 4 KiB 分片、8 帧窗口、累计 ACK、1.2 秒超时重传；
 * - 默认 4 KiB/8 帧；新客户端在 OPEN 中协商（最大 64 KiB/32 帧）；单会话上限 64 MiB。
 */
object MqttTunnelProtocol {
    /** 单帧 payload 的协议上限（长度字段为 u16）。 */
    const val MAX_FRAME_PAYLOAD = 65520
    const val DEFAULT_CHUNK_SIZE = 4096
    const val DEFAULT_WINDOW_FRAMES = 8
    const val MAX_CHUNK_SIZE = 64 * 1024
    const val MAX_WINDOW_FRAMES = 32

    /** 公共 broker 是共享资源，单会话限制 64 MiB。 */
    const val MAX_SESSION_BYTES = 64 * 1024 * 1024
    const val CAPABILITY_BYTES = 4
    // 1.3.0：初始即用更大的分片/窗口（48 KiB × 32 帧，约 1.5 MiB 在途），
    // 公共 broker 限速下比 32 KiB × 16 帧有明显吞吐提升；旧版对端会自动钳制。
    const val INITIAL_CHUNK_SIZE = 48 * 1024
    const val INITIAL_WINDOW_FRAMES = 32
    const val MAX_FRAME_BYTES = 4 + 1 + 12 + 15 + MAX_FRAME_PAYLOAD + 16
    const val MAX_RETRIES = 8
    const val OPEN_RETRY_MS = 1200L
    const val OPEN_TIMEOUT_MS = 9000L
    const val RETRANSMIT_TIMEOUT_MS = 1200L

    const val TYPE_OPEN: Int = 1
    const val TYPE_OPEN_ACK: Int = 2
    const val TYPE_DATA: Int = 3
    const val TYPE_ACK: Int = 4
    const val TYPE_FIN: Int = 5
    const val TYPE_RESET: Int = 6

    /** OPEN/OPEN_ACK 能力字段：分片 KiB + 窗口帧数；可选追加手机所在 broker（host:port）。 */
    fun encodeCapabilities(
        chunkSize: Int,
        windowFrames: Int,
        endpoint: String? = null
    ): ByteArray {
        val chunkKb = (chunkSize / 1024).coerceIn(4, MAX_CHUNK_SIZE / 1024)
        val window = windowFrames.coerceIn(1, MAX_WINDOW_FRAMES)
        val endpointBytes = endpoint?.trim()?.toByteArray(Charsets.UTF_8)
            ?.let { if (it.size > 64) it.copyOf(64) else it }
            ?: ByteArray(0)
        val buffer = ByteBuffer.allocate(CAPABILITY_BYTES + endpointBytes.size)
            .order(ByteOrder.BIG_ENDIAN)
        buffer.putShort(chunkKb.toShort())
        buffer.putShort(window.toShort())
        buffer.put(endpointBytes)
        return buffer.array()
    }

    /** 空 payload 视为旧版客户端（4 KiB/8 帧）。 */
    fun tryNegotiate(payload: ByteArray): Pair<Int, Int>? {
        if (payload.size < CAPABILITY_BYTES) return null
        val buffer = ByteBuffer.wrap(payload).order(ByteOrder.BIG_ENDIAN)
        val chunkKb = buffer.short.toInt() and 0xFFFF
        val window = buffer.short.toInt() and 0xFFFF
        val chunkSize = chunkKb.coerceIn(4, MAX_CHUNK_SIZE / 1024) * 1024
        return chunkSize to window.coerceIn(1, MAX_WINDOW_FRAMES)
    }

    fun upTopic(deviceId: String): String =
        "lumacraft/p2p/v3/${deviceId.lowercase()}/lct1/up"

    fun downTopic(deviceId: String): String =
        "lumacraft/p2p/v3/${deviceId.lowercase()}/lct1/down"

    fun deriveKey(p2pKeyHex: String): ByteArray {
        val mac = Mac.getInstance("HmacSHA256")
        mac.init(SecretKeySpec(SyncProtocol.hexToBytesStrict(p2pKeyHex), "HmacSHA256"))
        return mac.doFinal("LumaCraft-P2P-Mqtt-Tunnel-Key-v1".toByteArray(Charsets.UTF_8))
    }

    fun encodeFrame(
        key: ByteArray,
        topic: String,
        type: Int,
        session: Int,
        seq: Int,
        ack: Int,
        payload: ByteArray
    ): ByteArray {
        require(payload.size <= MAX_FRAME_PAYLOAD) { "payload too large" }
        val body = ByteBuffer.allocate(15 + payload.size).order(ByteOrder.BIG_ENDIAN)
        body.put(type.toByte())
        body.putInt(session)
        body.putInt(seq)
        body.putInt(ack)
        body.putShort(payload.size.toShort())
        body.put(payload)
        val nonce = ByteArray(12)
        SecureRandom().nextBytes(nonce)
        val cipher = Cipher.getInstance("AES/GCM/NoPadding")
        cipher.init(
            Cipher.ENCRYPT_MODE,
            SecretKeySpec(key, "AES"),
            GCMParameterSpec(128, nonce)
        )
        cipher.updateAAD("$topic|1".toByteArray(Charsets.UTF_8))
        val ciphertext = cipher.doFinal(body.array())
        val frame = ByteArray(4 + 1 + 12 + ciphertext.size)
        frame[0] = 'L'.code.toByte()
        frame[1] = 'C'.code.toByte()
        frame[2] = 'T'.code.toByte()
        frame[3] = '1'.code.toByte()
        frame[4] = 1
        System.arraycopy(nonce, 0, frame, 5, 12)
        System.arraycopy(ciphertext, 0, frame, 17, ciphertext.size)
        return frame
    }

    fun decodeFrame(
        key: ByteArray,
        topic: String,
        frame: ByteArray
    ): MqttTunnelFrame? {
        if (frame.size < 4 + 1 + 12 + 15 + 16 ||
            frame.size > MAX_FRAME_BYTES ||
            frame[0] != 'L'.code.toByte() ||
            frame[1] != 'C'.code.toByte() ||
            frame[2] != 'T'.code.toByte() ||
            frame[3] != '1'.code.toByte() ||
            frame[4] != 1.toByte()
        ) {
            return null
        }
        val nonce = frame.copyOfRange(5, 17)
        val ciphertext = frame.copyOfRange(17, frame.size)
        val plaintext = try {
            val cipher = Cipher.getInstance("AES/GCM/NoPadding")
            cipher.init(
                Cipher.DECRYPT_MODE,
                SecretKeySpec(key, "AES"),
                GCMParameterSpec(128, nonce)
            )
            cipher.updateAAD("$topic|1".toByteArray(Charsets.UTF_8))
            cipher.doFinal(ciphertext)
        } catch (e: GeneralSecurityException) {
            return null
        }
        if (plaintext.size < 15) return null
        val buffer = ByteBuffer.wrap(plaintext).order(ByteOrder.BIG_ENDIAN)
        val type = buffer.get().toInt() and 0xFF
        val session = buffer.int
        val seq = buffer.int
        val ack = buffer.int
        val length = buffer.short.toInt() and 0xFFFF
        if (type < TYPE_OPEN || type > TYPE_RESET ||
            length > MAX_FRAME_PAYLOAD || plaintext.size != 15 + length
        ) {
            return null
        }
        val payload = ByteArray(length)
        buffer.get(payload)
        return MqttTunnelFrame(type, session, seq, ack, payload)
    }
}

data class MqttEndpoint(val host: String, val port: Int, val useTls: Boolean) {
    override fun toString(): String =
        "${if (useTls) "mqtts" else "mqtt"}://$host:$port"
}

object MqttEndpoints {
    /** TLS 组先并行尝试；全部失败后再并行尝试明文 1883。 */
    val default: List<MqttEndpoint> = listOf(
        MqttEndpoint("broker-cn.emqx.io", 8883, true),
        MqttEndpoint("broker.emqx.io", 8883, true),
        MqttEndpoint("broker-cn.emqx.io", 1883, false),
        MqttEndpoint("broker.codenow.cn", 1883, false)
    )
}

/**
 * 公共 broker 竞速：同一组内全部并行连接+订阅，第一个 SUBACK 胜出。
 * 避免 5 个 broker 串行等待，把跨网络失败时间从几分钟压到约 20 秒。
 */
object MqttBrokerRacer {
    private sealed class RaceResult {
        class Win(val client: Mqtt311Client, val endpoint: MqttEndpoint) : RaceResult()
        object Fail : RaceResult()
    }

    fun connect(
        clientPrefix: String,
        topics: List<String>,
        log: (String) -> Unit = {}
    ): Pair<Mqtt311Client, MqttEndpoint> {
        val tls = MqttEndpoints.default.filter { it.useTls }
        val plain = MqttEndpoints.default.filter { !it.useTls }
        val winner = race(clientPrefix, topics, tls)
            ?: race(clientPrefix, topics, plain)
            ?: throw IOException("公共 MQTT 信令不可用：TLS 8883 与明文 1883 均失败")
        log("MQTT 已连接（${winner.second}）")
        return winner
    }

    /**
     * 多连接模式：并行连接全部接入点，收集所有在 10 秒内成功订阅的连接。
     * 至少一条成功即可；失败的不影响其它连接。
     */
    fun connectAll(
        clientPrefix: String,
        topics: List<String>,
        log: (String) -> Unit = {},
        maxClients: Int = MqttEndpoints.default.size
    ): List<Pair<Mqtt311Client, MqttEndpoint>> {
        val endpoints = MqttEndpoints.default.take(maxClients)
        val results = LinkedBlockingQueue<Pair<Mqtt311Client, MqttEndpoint>>(endpoints.size)
        val stop = AtomicBoolean(false)
        for (endpoint in endpoints) {
            thread(name = "LumaCraft-MQTT-all", isDaemon = true) {
                if (stop.get()) return@thread
                val client = Mqtt311Client()
                try {
                    client.connect(
                        endpoint.host,
                        endpoint.port,
                        "$clientPrefix-${SyncProtocol.randomHex(4)}",
                        8000,
                        endpoint.useTls
                    )
                    client.subscribe(topics, 8000)
                    if (stop.get()) {
                        client.close()
                    } else {
                        results.put(client to endpoint)
                    }
                } catch (e: Exception) {
                    Log.i("MqttBrokerRacer", "$endpoint 连接失败：${e.message}")
                    client.close()
                }
            }
        }

        val winners = ArrayList<Pair<Mqtt311Client, MqttEndpoint>>()
        val deadline = System.currentTimeMillis() + 10_000
        var remaining = endpoints.size
        while (remaining > 0) {
            val waitMs = (deadline - System.currentTimeMillis()).coerceAtLeast(1)
            val result = try {
                results.poll(waitMs, TimeUnit.MILLISECONDS)
            } catch (e: InterruptedException) {
                Thread.currentThread().interrupt()
                break
            }
            remaining--
            if (result != null) {
                winners.add(result)
            }
            if (System.currentTimeMillis() >= deadline) break
        }
        stop.set(true)
        if (winners.isEmpty()) {
            throw IOException("公共 MQTT 中继不可用：所有 broker 均未响应")
        }
        log("MQTT 已连接 ${winners.size} 个 broker：" +
            winners.joinToString("、") { it.second.toString() })
        return winners
    }

    private fun race(
        clientPrefix: String,
        topics: List<String>,
        endpoints: List<MqttEndpoint>
    ): Pair<Mqtt311Client, MqttEndpoint>? {
        if (endpoints.isEmpty()) return null
        // LinkedBlockingQueue 不允许 null：失败也必须投递一个非空哨兵，
        // 否则 worker 线程会抛 NullPointerException 并直接杀掉进程。
        val results = LinkedBlockingQueue<RaceResult>()
        val stop = AtomicBoolean(false)

        for (endpoint in endpoints) {
            thread(name = "LumaCraft-MQTT-race", isDaemon = true) {
                if (stop.get()) {
                    results.put(RaceResult.Fail)
                    return@thread
                }
                val client = Mqtt311Client()
                try {
                    client.connect(
                        endpoint.host,
                        endpoint.port,
                        "$clientPrefix-${SyncProtocol.randomHex(4)}",
                        8000,
                        endpoint.useTls
                    )
                    client.subscribe(topics, 8000)
                    if (stop.compareAndSet(false, true)) {
                        results.put(RaceResult.Win(client, endpoint))
                    } else {
                        client.close()
                        results.put(RaceResult.Fail)
                    }
                } catch (e: Exception) {
                    Log.i("MqttBrokerRacer", "$endpoint 连接失败：${e.message}")
                    client.close()
                    results.put(RaceResult.Fail)
                }
            }
        }

        var remaining = endpoints.size
        val deadline = System.currentTimeMillis() + 12_000
        while (remaining > 0) {
            val waitMs = (deadline - System.currentTimeMillis()).coerceAtLeast(1)
            val result = try {
                results.poll(waitMs, TimeUnit.MILLISECONDS)
            } catch (e: InterruptedException) {
                Thread.currentThread().interrupt()
                break
            } ?: break
            remaining--
            if (result is RaceResult.Win) {
                stop.set(true)
                return result.client to result.endpoint
            }
        }
        stop.set(true)
        return null
    }
}

data class MqttTunnelFrame(
    val type: Int,
    val session: Int,
    val seq: Int,
    val ack: Int,
    val payload: ByteArray
)

/** 发布能力；测试可注入内存实现，生产使用 Mqtt311Client。 */
interface MqttPublisher {
    /** 至少一条底层连接可用。 */
    val isHealthy: Boolean

    fun publish(topic: String, payload: ByteArray)

    fun close()
}

/**
 * 多连接发布：数据帧在健康连接间轮询，电脑在所有 broker 都有订阅，
 * 收到乱序帧后由 LCT1 按 seq 重组。
 *
 * 健壮性约定（1.3.0）：
 * - 任意一条连接可用就算在线；单条 broker 掉线不会中断传输；
 * - 轮询命中死连接时自动跳过并改走下一条健康连接（该帧立即重新分配）；
 * - 发送失败会把该连接标记为不可用并关闭，后续帧只走存活路径；
 * - 只有全部连接都不可用时才抛出，交给上层按 .part 续传重建。
 */
class MultiMqttPublisher(private val clients: List<MqttPublisher>) : MqttPublisher {
    private val counter = java.util.concurrent.atomic.AtomicInteger(0)

    override val isHealthy: Boolean
        get() = clients.any { it.isHealthy }

    override fun publish(topic: String, payload: ByteArray) {
        if (clients.isEmpty()) throw IOException("MQTT 未连接")
        val count = clients.size
        val start = Math.floorMod(counter.getAndIncrement(), count)
        var lastError: IOException? = null
        for (offset in 0 until count) {
            val client = clients[(start + offset) % count]
            if (!client.isHealthy) continue
            try {
                client.publish(topic, payload)
                return
            } catch (e: Exception) {
                // 该路已失效：关闭并将其从后续轮询中剔除，立即尝试下一路。
                lastError = if (e is IOException) e else IOException(e)
                try {
                    client.close()
                } catch (ignored: Exception) {
                    // 忽略单条连接关闭失败
                }
            }
        }
        throw lastError ?: IOException("MQTT 所有连接均不可用")
    }

    override fun close() {
        for (client in clients) {
            try {
                client.close()
            } catch (e: Exception) {
                // 忽略单条连接关闭失败
            }
        }
    }
}

/** 把 MQTT 报文伪装成可靠字节流，供 [SecureP2pClient] 的 LCP2 帧层使用。 */
class MqttTunnelStream(
    private val mqtt: MqttPublisher,
    private val sendTopic: String,
    private val recvTopic: String,
    private val key: ByteArray,
    val session: Int,
    private val onFault: (String) -> Unit = {},
    initialChunkSize: Int = MqttTunnelProtocol.DEFAULT_CHUNK_SIZE,
    initialWindowFrames: Int = MqttTunnelProtocol.DEFAULT_WINDOW_FRAMES
) : java.io.Closeable {

    private class Segment(val data: ByteArray, var lastSentMs: Long, var retries: Int = 0)

    private val readQueue = LinkedBlockingQueue<ByteArray>(64)
    private val eof = ByteArray(0)
    private val unacked = TreeMap<Int, Segment>()
    private val outOfOrder = TreeMap<Int, ByteArray>()
    private val chunkSize = initialChunkSize.coerceIn(1024, MqttTunnelProtocol.MAX_CHUNK_SIZE)
    private val windowFrames = initialWindowFrames.coerceIn(1, MqttTunnelProtocol.MAX_WINDOW_FRAMES)
    private val window = Semaphore(windowFrames)
    private val stateLock = Any()
    private val closed = AtomicBoolean(false)
    private val faultRef = AtomicReference<IOException?>(null)
    private val timer: ScheduledExecutorService =
        Executors.newSingleThreadScheduledExecutor { runnable ->
            Thread(runnable, "LumaCraft-MqttTunnel").apply { isDaemon = true }
        }
    private var currentRead: ByteArray? = null
    private var currentReadOffset = 0
    private var sendNext = 0
    private var recvNext = 0
    private var finOffset: Int? = null
    private var remoteFin = false
    private var sentFin = false
    private var lastFinSentMs = 0L
    private var finRetries = 0
    @Volatile
    private var lastReceiveMs = System.currentTimeMillis()

    // ACK 合并：连续 DATA 帧只回最新累计 ACK（约 25 次/秒），减少公共 broker 报文数。
    private val pendingAck = java.util.concurrent.atomic.AtomicInteger(-1)
    private val ackScheduled = AtomicBoolean(false)

    init {
        timer.scheduleAtFixedRate({ tick() }, 200, 200, TimeUnit.MILLISECONDS)
    }

    /** 任意路径仍可用即视为在线；全部失效才会 fault。 */
    val isOpen: Boolean
        get() = !closed.get() && faultRef.get() == null

    fun handleFrame(frame: MqttTunnelFrame) {
        if (frame.session != session) return
        lastReceiveMs = System.currentTimeMillis()
        when (frame.type) {
            MqttTunnelProtocol.TYPE_DATA -> handleData(frame.seq, frame.payload)
            MqttTunnelProtocol.TYPE_ACK -> handleAck(frame.ack)
            MqttTunnelProtocol.TYPE_FIN -> handleFin(frame.seq)
            MqttTunnelProtocol.TYPE_RESET -> fault(
                IOException("MQTT 中继被对方重置")
            )
        }
    }

    private fun handleData(seq: Int, payload: ByteArray) {
        synchronized(stateLock) {
            if (faultRef.get() != null || remoteFin) return
            if (seq == recvNext) {
                deliver(payload)
                recvNext += payload.size
                while (true) {
                    val next = outOfOrder.remove(recvNext) ?: break
                    deliver(next)
                    recvNext += next.size
                }
            } else if (seq > recvNext) {
                if (outOfOrder.size < 64 && !outOfOrder.containsKey(seq)) {
                    outOfOrder[seq] = payload
                }
            }
            if (recvNext > MqttTunnelProtocol.MAX_SESSION_BYTES) {
                fault(IOException("MQTT 中继单次会话超过 64 MiB，已中止"))
                return
            }
            val fin = finOffset
            if (fin != null && recvNext >= fin && outOfOrder.isEmpty()) {
                remoteFin = true
                readQueue.offer(eof)
            }
        }
        scheduleAck(recvNext)
    }

    /** 40ms 窗口内只发一次 ACK，携带期间最新的累计偏移。 */
    private fun scheduleAck(ack: Int) {
        pendingAck.set(ack)
        if (!ackScheduled.compareAndSet(false, true)) return
        try {
            timer.schedule({
                ackScheduled.set(false)
                val latest = pendingAck.get()
                if (latest >= 0) {
                    sendControl(MqttTunnelProtocol.TYPE_ACK, 0, latest)
                }
            }, 40, TimeUnit.MILLISECONDS)
        } catch (e: Exception) {
            ackScheduled.set(false)
        }
    }

    private fun deliver(payload: ByteArray) {
        if (!readQueue.offer(payload)) {
            fault(IOException("MQTT 中继接收缓冲已满"))
        }
    }

    private fun handleAck(ack: Int) {
        var released = 0
        synchronized(stateLock) {
            while (true) {
                val first = unacked.firstEntry() ?: break
                if (first.key + first.value.data.size > ack) break
                unacked.remove(first.key)
                released++
            }
        }
        repeat(released) { window.release() }
    }

    private fun handleFin(fin: Int) {
        synchronized(stateLock) {
            finOffset = fin
            if (recvNext >= fin && outOfOrder.isEmpty()) {
                remoteFin = true
                readQueue.offer(eof)
            }
        }
    }

    private fun tick() {
        if (closed.get()) return
        val now = System.currentTimeMillis()
        val resend = ArrayList<Pair<Int, ByteArray>>()
        synchronized(stateLock) {
            val iterator = unacked.entries.iterator()
            while (iterator.hasNext()) {
                val entry = iterator.next()
                if (now - entry.value.lastSentMs < MqttTunnelProtocol.RETRANSMIT_TIMEOUT_MS) {
                    continue
                }
                if (entry.value.retries >= MqttTunnelProtocol.MAX_RETRIES) {
                    fault(IOException("MQTT 中继重传失败，对端可能已离线"))
                    return
                }
                entry.value.retries++
                entry.value.lastSentMs = now
                resend.add(entry.key to entry.value.data)
            }
        }
        for ((seq, data) in resend) {
            try {
                sendData(seq, data)
            } catch (e: IOException) {
                fault(e)
                return
            }
        }
        // 有未确认数据却 30 秒收不到任何帧：broker 半开或对端掉线。
        // 主动失败让上层重连，按 .part 续传。
        val stalled = synchronized(stateLock) {
            unacked.isNotEmpty() && now - lastReceiveMs > 30_000
        }
        if (stalled) {
            fault(IOException("MQTT 中继 30 秒无响应，正在重连"))
            return
        }
        if (sentFin && now - lastFinSentMs >= MqttTunnelProtocol.RETRANSMIT_TIMEOUT_MS) {
            if (finRetries++ >= MqttTunnelProtocol.MAX_RETRIES) return
            lastFinSentMs = now
            sendControl(MqttTunnelProtocol.TYPE_FIN, sendNext, 0)
        }
    }

    private fun sendData(seq: Int, payload: ByteArray) {
        val frame = MqttTunnelProtocol.encodeFrame(
            key, sendTopic, MqttTunnelProtocol.TYPE_DATA, session, seq, 0, payload
        )
        mqtt.publish(sendTopic, frame)
    }

    private fun sendControl(type: Int, seq: Int, ack: Int, payload: ByteArray = ByteArray(0)) {
        try {
            val frame = MqttTunnelProtocol.encodeFrame(
                key, sendTopic, type, session, seq, ack, payload
            )
            mqtt.publish(sendTopic, frame)
        } catch (e: Exception) {
            // 连接已断：由读取方/tick 感知。
        }
    }

    fun write(data: ByteArray, offset: Int, length: Int) {
        if (closed.get()) throw IOException("MQTT 中继已关闭")
        faultRef.get()?.let { throw it }
        var cursor = offset
        val end = offset + length
        while (cursor < end) {
            val size = minOf(chunkSize, end - cursor)
            val chunk = data.copyOfRange(cursor, cursor + size)
            window.acquire()
            faultRef.get()?.let {
                window.release()
                throw it
            }
            val seq: Int
            synchronized(stateLock) {
                seq = sendNext
                sendNext += chunk.size
                unacked[seq] = Segment(chunk, System.currentTimeMillis())
            }
            try {
                sendData(seq, chunk)
            } catch (e: IOException) {
                fault(e)
                throw e
            }
            cursor += size
        }
    }

    /**
     * 批量读取。DataInputStream.readFully 会走这个重载；若只实现 read()，
     * 64 KiB 的 LCP2 结果帧会被拆成 6 万多次单字节调用，CPU 开销明显。
     */
    fun read(buffer: ByteArray, offset: Int, length: Int): Int {
        if (offset < 0 || length < 0 || offset + length > buffer.size) {
            throw IndexOutOfBoundsException("buffer=$offset+$length/${buffer.size}")
        }
        if (length == 0) return 0
        var chunk = currentRead
        if (chunk == null) {
            val next = try {
                readQueue.take()
            } catch (e: InterruptedException) {
                Thread.currentThread().interrupt()
                throw IOException("MQTT 中继读取被中断", e)
            }
            if (next === eof || next.isEmpty()) {
                faultRef.get()?.let { throw it }
                return -1
            }
            currentRead = next
            currentReadOffset = 0
            chunk = next
        }
        val data = chunk ?: return -1
        val available = data.size - currentReadOffset
        val copied = minOf(length, available)
        System.arraycopy(data, currentReadOffset, buffer, offset, copied)
        currentReadOffset += copied
        if (currentReadOffset >= data.size) {
            currentRead = null
            currentReadOffset = 0
        }
        return copied
    }

    fun read(): Int {
        val single = ByteArray(1)
        val count = read(single, 0, 1)
        return if (count < 0) -1 else single[0].toInt() and 0xFF
    }

    private fun fault(error: Exception) {
        if (faultRef.compareAndSet(null, error as? IOException ?: IOException(error))) {
            readQueue.offer(eof)
            // 唤醒卡在窗口等待的写线程；流已失效，它们会读到 faultRef 后抛错。
            try {
                window.release(windowFrames)
            } catch (ignored: Exception) {
                // 忽略。
            }
            onFault(error.message ?: "MQTT 中继异常")
        }
    }

    override fun close() {
        if (!closed.compareAndSet(false, true)) return
        if (!remoteFin) {
            sentFin = true
            lastFinSentMs = System.currentTimeMillis()
            sendControl(MqttTunnelProtocol.TYPE_FIN, sendNext, 0)
        }
        timer.shutdownNow()
        try {
            mqtt.close()
        } catch (e: Exception) {
            // 忽略。
        }
        readQueue.offer(eof)
    }

    fun inputStream(): InputStream = object : InputStream() {
        override fun read(): Int = this@MqttTunnelStream.read()

        override fun read(b: ByteArray, off: Int, len: Int): Int =
            this@MqttTunnelStream.read(b, off, len)

        // 半关闭不销毁整条隧道：由 SecureP2pClient.closeSocketOnly() 统一关闭。
        override fun close() {}
    }

    fun outputStream(): OutputStream = object : OutputStream() {
        override fun write(b: Int) {
            write(byteArrayOf(b.toByte()), 0, 1)
        }

        override fun write(b: ByteArray, off: Int, len: Int) {
            this@MqttTunnelStream.write(b, off, len)
        }

        override fun flush() {}

        override fun close() {}
    }
}

/**
 * 手机侧发起 LCT1：由 [MqttBrokerRacer] 并行选出可用 broker，
 * 再在该 broker 上重发 OPEN，直到电脑回 OPEN_ACK 或超时。
 */
object MqttTunnelConnector {
    fun connect(
        deviceId: String,
        p2pKeyHex: String,
        log: (String) -> Unit = {}
    ): MqttTunnelStream {
        if (deviceId.length != 32 || !SyncProtocol.isValidHex64(p2pKeyHex)) {
            throw P2pConnectionException("MQTT 中继需要有效的设备 ID 与配对密钥")
        }
        val key = MqttTunnelProtocol.deriveKey(p2pKeyHex)
        val upTopic = MqttTunnelProtocol.upTopic(deviceId)
        val downTopic = MqttTunnelProtocol.downTopic(deviceId)

        val pairs = try {
            MqttBrokerRacer.connectAll("lumacraft-mt-ph", listOf(downTopic), log)
        } catch (e: Exception) {
            throw P2pConnectionException(
                "公共 MQTT 中继不可用：${e.message ?: "所有 broker 均未响应"}",
                e
            )
        }
        val endpoint = pairs.first().second
        val publisher = MultiMqttPublisher(pairs.map { it.first })

        var stream: MqttTunnelStream? = null
        try {
            val session = SecureRandom().nextInt().let { if (it == 0) 1 else it }
            val accepted = CountDownLatch(1)
            val rejected = AtomicReference<String?>(null)
            val ackPayload = AtomicReference<ByteArray?>(null)
            val pending = ArrayList<MqttTunnelFrame>()
            var tunnel: MqttTunnelStream? = null
            val proposal = MqttTunnelProtocol.encodeCapabilities(
                MqttTunnelProtocol.INITIAL_CHUNK_SIZE,
                MqttTunnelProtocol.INITIAL_WINDOW_FRAMES,
                "${endpoint.host}:${endpoint.port}"
            )

            for ((client, _) in pairs) {
            client.startReadLoop { topic, payload ->
                if (topic != downTopic) return@startReadLoop
                val frame = MqttTunnelProtocol.decodeFrame(key, topic, payload)
                    ?: return@startReadLoop
                if (frame.session != session) return@startReadLoop
                when (frame.type) {
                    MqttTunnelProtocol.TYPE_OPEN_ACK -> {
                        ackPayload.set(frame.payload)
                        accepted.countDown()
                    }
                    MqttTunnelProtocol.TYPE_RESET -> {
                        rejected.set("电脑拒绝建立 MQTT 中继会话")
                        accepted.countDown()
                    }
                    else -> synchronized(pending) {
                        if (accepted.count > 0L) {
                            if (pending.size < 32) {
                                pending.add(frame)
                            }
                        } else {
                            tunnel?.handleFrame(frame)
                        }
                        Unit
                    }
                }
            }
            }

            val deadline = System.currentTimeMillis() + MqttTunnelProtocol.OPEN_TIMEOUT_MS
            while (System.currentTimeMillis() < deadline) {
                if (accepted.count == 0L) break
                val open = MqttTunnelProtocol.encodeFrame(
                    key, upTopic, MqttTunnelProtocol.TYPE_OPEN, session, 0, 0, proposal
                )
                publisher.publish(upTopic, open)
                if (accepted.await(MqttTunnelProtocol.OPEN_RETRY_MS, TimeUnit.MILLISECONDS)) {
                    break
                }
            }
            if (accepted.count != 0L) {
                throw P2pConnectionException("MQTT 中继等待电脑响应超时")
            }
            rejected.get()?.let { throw P2pConnectionException(it) }

            val negotiated = MqttTunnelProtocol.tryNegotiate(
                ackPayload.get() ?: ByteArray(0)
            )
            val chunkSize = negotiated?.first ?: MqttTunnelProtocol.DEFAULT_CHUNK_SIZE
            val windowFrames = negotiated?.second ?: MqttTunnelProtocol.DEFAULT_WINDOW_FRAMES
            stream = MqttTunnelStream(
                publisher, upTopic, downTopic, key, session,
                onFault = { message -> log(message) },
                initialChunkSize = chunkSize,
                initialWindowFrames = windowFrames
            )
            synchronized(pending) {
                tunnel = stream
                for (frame in pending) stream.handleFrame(frame)
                pending.clear()
            }
            log(
                "MQTT 小文件中继已连接（$endpoint，" +
                    "${chunkSize / 1024} KiB × $windowFrames 帧）"
            )
            return stream
        } catch (e: Exception) {
            try {
                stream?.close()
            } catch (ignored: Exception) {
                // 忽略。
            }
            try {
                publisher.close()
            } catch (ignored: Exception) {
                // 忽略。
            }
            throw if (e is P2pConnectionException) e else P2pConnectionException(
                "MQTT 中继建立失败（$endpoint）：${e.message ?: "未知错误"}",
                e
            )
        }
    }
}
